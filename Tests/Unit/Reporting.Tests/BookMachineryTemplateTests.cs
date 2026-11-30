using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.Formatting;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers.Sections;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>The machinery sub-sections of the one-skeleton book: the FSD rows with their tick boxes, the rights rows, the per-machine table, the machine-only book and the sections the other types add.</summary>
public class BookMachineryTemplateTests
{
    private static Task<string> RenderAsync(string template, AppraisalSummaryModel model) =>
        new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance).RenderRawAsync(template, model, CancellationToken.None);

    private const string Funcs = "{{ include 'partials/book-funcs' }}{{ ms = model.machine_section }}";

    private static MachineSection Machine() => new()
    {
        SummaryText = "เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักร จำนวน 2 เครื่อง สำรวจพบ 2 เครื่อง",
        InstalledInUseCount = 2, WreckageCount = 0, MarketDemandAvailable = true, MarketDemand = "ตลาดมือสองมีต่อเนื่อง",
        Proprietor = "บริษัท เอ จำกัด", OwnerName = "บริษัท บี จำกัด", Obligation = "ไม่มี", MachineLocation = "เลขที่ 1 ต.ตัวอย่าง",
        Machines = [new MachineRow { Sequence = 1, Quantity = 1, MachineName = "เครื่องฉีด 160 ตัน", Model = "MA1600", YearOfManufacture = 2562 }]
    };

    [Fact]
    public async Task General_rows_tick_the_installed_and_market_boxes_and_leave_the_wreckage_box_empty()
    {
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-general' }}", new AppraisalSummaryModel { MachineSection = Machine() });

        html.Should().Contain("เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักร จำนวน 2 เครื่อง สำรวจพบ 2 เครื่อง")
            .And.Contain("<span class=\"ck on\"></span>ได้ทำการติดตั้งเสร็จและใช้งานแล้ว จำนวน 2 เครื่อง")
            .And.Contain("<span class=\"ck\"></span>ประเมินมูลค่าซาก")
            .And.Contain("ความต้องการของตลาด</span><span class=\"c\">:</span><span class=\"v\"><span class=\"ck on\"></span>ใช้งานได้ / ใช้งานอยู่")
            .And.Contain("ตลาดมือสองมีต่อเนื่อง");
    }

    [Fact]
    public async Task The_industry_row_prints_only_when_there_is_no_summary_paragraph()
    {
        const string tpl = Funcs + "{{ include 'partials/book-machine-general' }}";
        var without = await RenderAsync(tpl, new AppraisalSummaryModel { MachineSection = new MachineSection { InIndustrial = "ผลิตอาหาร" } });
        var with = await RenderAsync(tpl, new AppraisalSummaryModel { MachineSection = new MachineSection { InIndustrial = "ผลิตอาหาร", SummaryText = "เครื่องจักรที่ประเมินมูลค่า คือ ..." } });

        without.Should().Contain("<span class=\"l\">ใช้ในอุตสาหกรรม</span><span class=\"c\">:</span><span class=\"v\">ผลิตอาหาร</span>");
        with.Should().NotContain("ใช้ในอุตสาหกรรม</span>");
    }

    [Fact]
    public async Task An_unknown_market_demand_leaves_the_box_empty()
    {
        var m = Machine();
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-general' }}",
            new AppraisalSummaryModel { MachineSection = new MachineSection { InstalledInUseCount = 1, MarketDemandAvailable = null, SummaryText = m.SummaryText } });

        html.Should().Contain("ความต้องการของตลาด</span><span class=\"c\">:</span><span class=\"v\"><span class=\"ck\"></span>ใช้งานได้ / ใช้งานอยู่");
    }

    [Theory]
    [InlineData(true, "(บริษัทฯประเมินมูลค่าตามเอกสาร")]
    [InlineData(false, "(ธนาคารฯประเมินมูลค่าตามเอกสาร")]
    public async Task The_fixed_note_names_the_company_in_an_external_book_and_the_bank_in_an_internal_one(bool external, string note)
    {
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-general' }}", new AppraisalSummaryModel { IsExternal = external, MachineSection = Machine() });

        html.Should().Contain(note);
    }

    [Fact]
    public async Task Rights_rows_print_label_colon_value_and_no_machine_location_row()
    {
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-rights' }}", new AppraisalSummaryModel { MachineSection = Machine() });

        html.Should().Contain("<span class=\"l\">ผู้ถือกรรมสิทธิ์</span><span class=\"c\">:</span><span class=\"v\">บริษัท เอ จำกัด</span>")
            .And.Contain("ผู้ครอบครองเครื่องจักร").And.Contain("ภาระผูกพันการจำนอง").And.Contain("อื่นๆ")
            .And.NotContain("สถานที่ตั้งเครื่องจักร").And.NotContain("mrights");
    }

    [Fact]
    public async Task The_machine_table_has_one_row_per_machine_under_the_three_fsd_headings()
    {
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-block' }}", new AppraisalSummaryModel { MachineSection = Machine() });

        html.Should().Contain("<th>ลำดับ</th><th>จำนวน</th><th>ชื่อและรายละเอียดของเครื่องจักรพร้อมอุปกรณ์</th>")
            .And.Contain("เครื่องฉีด 160 ตัน").And.Contain("MA1600 , ปี 2562");
        html.Split("<tr>").Length.Should().Be(3); // the head row and one machine row
    }

    [Fact]
    public async Task The_machine_only_book_prints_the_skeleton_without_the_old_section_1_rows()
    {
        var html = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel
        {
            BodyType = "machine", ReportIntro = new ReportIntroSection { Assignment = "ตามที่ ได้รับการว่าจ้าง", ValuationPurpose = "เพื่อขอสินเชื่อ", PropertyCharacteristics = "ลักษณะ" },
            MachineSection = new MachineSection { MachineLocation = "เลขที่ 1", Machines = Machine().Machines }
        });

        string[] headings = ["<span>2.</span><span>ทำเลที่ตั้งทรัพย์สิน</span>", "<span>2.1</span><span>ที่ตั้งทรัพย์สินที่ประเมิน</span>", "<span>3.</span><span>ทรัพย์สินที่ประเมินมูลค่า</span>", "<span>3.1</span><span>ลักษณะทั่วไปของเครื่องจักร</span>",
            "<span>3.2</span><span>สิทธิและเงื่อนไขข้อจำกัดทางกฎหมาย</span>", "<span class=\"l\">ผู้ถือกรรมสิทธิ์</span>",
            "<span>3.3</span><span>รายละเอียดเครื่องจักรรายรายการ</span>",
            "<span>4.</span><span>การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า</span>", "<span>5.</span><span>การประเมินมูลค่าทรัพย์สิน</span>", "<span>6.</span><span>สรุปการประเมินมูลค่าทรัพย์สิน</span>"];
        headings.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        // Machinery has no title document: no section 2 of its own, the numbers close up (1, 2, then the tail from 3) and every printed section keeps a part for the contents list.
        html.Should().Contain("<!-- PART: body s2 -->").And.Contain("<!-- PART: body s3 -->").And.Contain("<!-- PART: body s4 -->").And.Contain("<!-- PART: body s5 -->").And.Contain("<!-- PART: body s6 -->")
            .And.NotContain("<!-- PART: body s7 -->").And.NotContain("เอกสารสิทธิ์").And.NotContain("กรรมสิทธิ์และภาระผูกพันเครื่องจักร").And.NotContain("<span>4.1</span><span>ลักษณะทั่วไปของเครื่องจักร</span>").And.NotContain("page-break-before:always").And.Contain("มูลค่าตลาดเครื่องจักร")
            .And.NotContain("อาคารที่ติดตั้ง").And.NotContain("ตามที่ ได้รับการว่าจ้าง").And.NotContain("เพื่อขอสินเชื่อ").And.NotContain("ลักษณะ</p>")
            .And.NotContain("กฎหมายและข้อกำหนดที่เกี่ยวข้อง");
    }

    [Fact]
    public async Task The_machine_only_contents_list_closes_up_and_every_entry_points_at_a_printed_part()
    {
        var model = new AppraisalSummaryModel { BodyType = "machine", MachineSection = Machine() };
        var toc = await RenderAsync("{{ include 'partials/book-front-matter' }}", model);
        var body = await RenderAsync("{{ include 'partials/book-flow-main' }}", model);

        string[] entries = ["1. วัตถุประสงค์</span><i></i><span>[[PAGE:s1]]", "2. ทำเลที่ตั้งทรัพย์สิน</span><i></i><span>[[PAGE:s2]]", "3. ทรัพย์สินที่ประเมินมูลค่า</span><i></i><span>[[PAGE:s3]]", "4. การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า</span><i></i><span>[[PAGE:s4]]",
            "5. การประเมินมูลค่าทรัพย์สิน</span><i></i><span>[[PAGE:s5]]", "6. สรุปการประเมินมูลค่าทรัพย์สิน</span><i></i><span>[[PAGE:s6]]"];
        entries.Select(e => toc.IndexOf(e, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        toc.Should().NotContain("เอกสารสิทธิ์").And.NotContain("[[PAGE:s7]]");
        foreach (var id in new[] { "s2", "s3", "s4", "s5", "s6" }) body.Should().Contain($"<!-- PART: body {id} -->");   // s1 is the intro page, printed outside book-flow-main
    }

    [Fact]
    public async Task The_rights_get_their_own_numbered_sub_section_between_the_general_part_and_the_machine_table()
    {
        var html = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "machine", MachineSection = Machine() });

        string[] order = ["ลักษณะทั่วไปของเครื่องจักร", "<span class=\"l\">ความต้องการของตลาด</span>", "<span>3.2</span><span>สิทธิและเงื่อนไขข้อจำกัดทางกฎหมาย</span>", "<span class=\"l\">ผู้ถือกรรมสิทธิ์</span>", "<span>3.3</span><span>รายละเอียดเครื่องจักรรายรายการ</span>", "เครื่องฉีด 160 ตัน"];
        order.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        html.Should().NotContain("vk-sub\">กรรมสิทธิ์และภาระผูกพัน");
    }

    [Fact]
    public async Task The_land_building_book_adds_the_machinery_rows_only_when_it_holds_machinery()
    {
        var plain = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "standard" });
        var mixed = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "standard", MachineSection = Machine() });

        plain.Should().NotContain("เครื่องจักร");
        mixed.Should().Contain("<span class=\"l\">สถานที่ตั้งเครื่องจักร</span>").And.NotContain("กรรมสิทธิ์และภาระผูกพันเครื่องจักร").And.NotContain("vk-sub\">กรรมสิทธิ์และภาระผูกพัน")
            .And.Contain("<span>4.1</span><span>ลักษณะทั่วไปของเครื่องจักร</span>").And.Contain("<span>4.2</span><span>สิทธิและเงื่อนไขข้อจำกัดทางกฎหมาย</span>").And.Contain("<span>4.3</span><span>รายละเอียดเครื่องจักรรายรายการ</span>")
            .And.Contain("<span>5.</span><span>การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า</span>");   // no law records: no section 4, the tail closes up
    }

    [Fact]
    public async Task The_condo_book_adds_the_machinery_rows_only_when_it_holds_machinery()
    {
        var condo = new CondoSection { CondoName = "คอนโดตัวอย่าง" };
        var plain = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "condo", CondoSection = condo });
        var mixed = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "condo", CondoSection = condo, MachineSection = Machine() });

        plain.Should().NotContain("เครื่องจักร");
        mixed.Should().NotContain("กรรมสิทธิ์และภาระผูกพันเครื่องจักร").And.NotContain("<span>3.4</span>").And.NotContain("vk-sub\">กรรมสิทธิ์และภาระผูกพัน")
            .And.Contain("<span>4.3</span><span>ลักษณะทั่วไปของเครื่องจักร</span>").And.Contain("<span>4.4</span><span>สิทธิและเงื่อนไขข้อจำกัดทางกฎหมาย</span>").And.Contain("<span>4.5</span><span>รายละเอียดเครื่องจักรรายรายการ</span>");
    }

    [Fact]
    public async Task The_land_book_with_a_condo_unit_gets_the_four_condo_sub_sections()
    {
        var html = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = "standard", CondoSection = new CondoSection { CondoName = "คอนโดตัวอย่าง" } });

        html.Should().Contain("<span>2.1</span><span>ที่ตั้งทรัพย์สินที่ประเมิน</span>").And.Contain("ที่ตั้งอาคารชุด")
            .And.Contain("<span>3.1</span><span>หนังสือกรรมสิทธิ์ห้องชุด</span>")
            .And.Contain("<span>4.1</span><span>อาคารชุด</span>").And.Contain("<span>4.2</span><span>ห้องชุดที่ประเมิน</span>")
            .And.NotContain("กฎหมายอื่นๆ");
    }

    [Fact]
    public void The_value_summary_splits_registered_from_unregistered_and_its_totals_match_the_group()
    {
        (bool?, int?, decimal?)[] machines = [(true, 20, 200_000_000m), (true, 2, 7_825_964m), (false, 1, 3_291_750m), (null, 2, null)];

        var sum = CostMachineSectionLoader.Summarize(machines);

        sum.RegisteredCount.Should().Be(22);
        sum.RegisteredValue.Should().Be(207_825_964m);
        sum.UnregisteredCount.Should().Be(3); // the missing flag counts as unregistered
        sum.UnregisteredValue.Should().Be(3_291_750m);
        sum.TotalCount.Should().Be(machines.Sum(m => m.Item2 ?? 0));
        sum.TotalValue.Should().Be(machines.Sum(m => m.Item3 ?? 0m));
    }

    [Fact]
    public void A_bucket_with_no_priced_machine_has_no_value()
    {
        var sum = CostMachineSectionLoader.Summarize([(true, 5, 100m), (false, 1, null)]);

        sum.UnregisteredCount.Should().Be(1);
        sum.UnregisteredValue.Should().BeNull();
        sum.TotalValue.Should().Be(100m);
        CostMachineSectionLoader.Summarize([(true, 1, null)]).TotalValue.Should().BeNull();
    }

    private static AppraisalSummaryModel CostMachineBook(MachineValueSummary summary) => new()
    {
        BodyType = "machine", MachineSection = Machine(),
        CostMachineSections = [new CostMachineSection { Summary = summary, Groups = [new MachineCostGroup { Rows = [new MachineCostRow { Sequence = 1 }] }] }]
    };

    [Fact]
    public async Task The_machine_value_summary_prints_between_the_heading_and_the_methodology_cover_which_starts_a_new_page()
    {
        var html = await RenderAsync("{{ include 'partials/book-funcs' }}{{ grp = { group_number: 0 }; ref_pass = false; n6 = 0; h6 = '4.' }}{{ include 'partials/book-flow-methods' }}", CostMachineBook(new MachineValueSummary
        { RegisteredCount = 22, RegisteredValue = 207_825_964m, UnregisteredCount = 1, UnregisteredValue = null }));

        string[] order = ["<span>4.1</span><span>สรุปมูลค่าเครื่องจักร</span>", "<th>จำนวน<br>(เครื่อง)</th><th>เป็นเงิน<br>( บาท )</th>",
            "<td>(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว</td><td class=\"ctr\">22</td><td class=\"num\">207,825,964</td>",
            "<td>(2) เครื่องจักรที่ยังไม่จดทะเบียนกรรมสิทธิ์</td><td class=\"ctr\">1</td><td class=\"num\">-</td>",
            "<td class=\"ctr\">รวม</td><td class=\"ctr\">23</td><td class=\"num\">207,825,964</td>", "<div class=\"cm-cover\" style=\"break-before:page;\">"];
        order.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
    }

    [Fact]
    public async Task The_methodology_cover_carries_no_page_break_of_its_own_outside_the_numbered_book()
    {
        var model = CostMachineBook(new MachineValueSummary());

        var html = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}", model);

        html.Should().Contain("<div class=\"cm-cover\">").And.NotContain("break-before:page;\">");
    }

    private static MachineCostRow CostRow(int seq, bool registered, int qty, decimal? rcn, decimal? fmv, string name, bool notValued = false) =>
        new() { Sequence = seq, IsRegistered = registered, NotValued = notValued, Quantity = qty, Rcn = rcn, Fmv = fmv, MachineDetail = name };

    [Fact]
    public void Rows_sort_registered_first_keeping_display_order_inside_each_bucket()
    {
        (string Name, bool? Reg)[] rows = [("a", false), ("b", true), ("c", null), ("d", true), ("e", false)];

        CostMachineSectionLoader.RegisteredFirst(rows, r => r.Reg).Select(r => r.Name).Should().Equal("b", "d", "a", "c", "e");
    }

    private static MachineCostGroup MixedGroup() => new()
    {
        Rows = [CostRow(1, true, 2, 100m, 80m, "เครื่อง ก"), CostRow(2, true, 1, 50m, 40m, "เครื่อง ข"), CostRow(3, false, 3, 30m, null, "เครื่อง ค")],
        SurveyedCount = 6, TotalRcn = 180m, TotalFmv = 120m
    };

    [Fact]
    public void The_bucket_subtotals_add_up_to_the_group_total()
    {
        var g = MixedGroup();

        g.Registered.Should().BeEquivalentTo(new MachineBucketTotal { RowCount = 2, Count = 3, Rcn = 150m, Fmv = 120m });
        g.Unregistered.Should().BeEquivalentTo(new MachineBucketTotal { RowCount = 1, Count = 3, Rcn = 30m, Fmv = null });
        (g.Registered.Count + g.Unregistered.Count).Should().Be(g.SurveyedCount);
        (g.Registered.Rcn + g.Unregistered.Rcn).Should().Be(g.TotalRcn);
        ((g.Registered.Fmv ?? 0m) + (g.Unregistered.Fmv ?? 0m)).Should().Be(g.TotalFmv);
    }

    [Fact]
    public async Task The_cost_table_prints_each_bucket_as_heading_rows_subtotal_and_skips_an_empty_one()
    {
        var both = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}",
            new AppraisalSummaryModel { CostMachineSections = [new CostMachineSection { Groups = [MixedGroup()] }] });

        string[] order = ["(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว", "เครื่อง ก", "เครื่อง ข", "รวม (1) จำนวน 3 เครื่อง", "(2) เครื่องจักรที่ยังไม่จดทะเบียนกรรมสิทธิ์", "เครื่อง ค", "รวม (2) จำนวน 3 เครื่อง", "รวมมูลค่าเครื่องจักรและอุปกรณ์"];
        order.Select(h => both.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        both.Should().Contain("<td class=\"num nw\">150.00</td>").And.Contain("<td class=\"num nw\">120.00</td>");
        // one table per bucket, a caption above each; the group total is the last row of the last table only
        both.Split("<table class=\"grid cm-cost-table\">").Length.Should().Be(3);
        var tables = both.Split("<table class=\"grid cm-cost-table\">");
        tables[1].Should().Contain("รวม (1) จำนวน 3 เครื่อง").And.NotContain("รวมมูลค่าเครื่องจักรและอุปกรณ์").And.NotContain("เครื่อง ค");
        tables[2].Should().Contain("รวม (2) จำนวน 3 เครื่อง").And.Contain("รวมมูลค่าเครื่องจักรและอุปกรณ์");
        both.Split("class=\"cm-bucket-cap\"").Length.Should().Be(3);
        both.IndexOf("class=\"cm-bucket-cap\"", StringComparison.Ordinal).Should().BeLessThan(both.IndexOf("<table class=\"grid cm-cost-table\">", StringComparison.Ordinal));
        both.Should().Contain("break-after:avoid;");

        var onlyUnregistered = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}",
            new AppraisalSummaryModel { CostMachineSections = [new CostMachineSection { Groups = [new MachineCostGroup { Rows = [CostRow(1, false, 1, 1m, 1m, "เครื่อง ง")] }] }] });
        onlyUnregistered.Should().Contain("(2) เครื่องจักรที่ยังไม่จดทะเบียนกรรมสิทธิ์").And.Contain("รวม (2) จำนวน 1 เครื่อง")
            .And.NotContain("(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว").And.NotContain("รวม (1)");
        onlyUnregistered.Split("<table class=\"grid cm-cost-table\">").Length.Should().Be(2); // an empty bucket prints no caption and no table
        onlyUnregistered.Should().Contain("รวมมูลค่าเครื่องจักรและอุปกรณ์");
    }

    [Fact]
    public async Task A_not_found_or_not_valued_machine_prints_red_with_rcn_and_fmv_merged_and_a_normal_row_is_unchanged()
    {
        var html = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}", new AppraisalSummaryModel
        {
            CostMachineSections = [new CostMachineSection { Groups = [new MachineCostGroup { Rows =
            [
                CostRow(1, true, 1, 100m, 80m, "เครื่องปกติ"),
                CostRow(2, true, 1, 50m, 0m, "เครื่องไม่พบ", notValued: true)
            ] }] }]
        });

        html.Should().Contain("<tr class=\"cm-miss\">").And.Contain("tr.cm-miss td { color:#C00000; }")
            .And.Contain("<td class=\"ctr\" colspan=\"2\">สำรวจไม่พบ / ไม่ประเมินมูลค่า</td>");
        html.Split("<tr class=\"cm-miss\">").Length.Should().Be(2); // one row only
        html.Split("colspan=\"2\">สำรวจไม่พบ").Length.Should().Be(2); // the normal row keeps its two figure cells
        html.Should().Contain("<td class=\"num nw\">100.00</td>").And.Contain("<td class=\"num nw\">80.00</td>").And.NotContain("<td class=\"num nw\">50.00</td>");
        CostMachineSectionLoader.IsNotValued("03", null).Should().BeTrue();
        CostMachineSectionLoader.IsNotValued("01", false).Should().BeTrue();
        CostMachineSectionLoader.IsNotValued("01", null).Should().BeFalse();
    }

    [Fact]
    public async Task The_vat_note_prints_outside_the_numbered_book_only()
    {
        var model = CostMachineBook(new MachineValueSummary());

        var legacy = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}", model);
        var book = await RenderAsync("{{ include 'partials/book-funcs' }}{{ cms = model.cost_machine_sections[0]; cm_book = true }}{{ include 'partials/section-costmachine' }}", model);

        legacy.Should().Contain("<div class=\"cm-notes\">").And.Contain("ภาษีมูลค่าเพิ่ม 7 %");
        book.Should().NotContain("<div class=\"cm-notes\">").And.NotContain("ภาษีมูลค่าเพิ่ม 7 %");
    }

    [Fact]
    public async Task The_machine_list_sits_above_the_cost_table_in_the_book_and_each_name_stays_on_its_own_figures()
    {
        // machine_section lists the machines in the opposite order: the list must not pair names by position.
        var model = new AppraisalSummaryModel
        {
            MachineSection = new MachineSection { Machines = [new MachineRow { Sequence = 1, MachineName = "เครื่องบด" }, new MachineRow { Sequence = 2, MachineName = "เครื่องฉีด" }] },
            CostMachineSections = [new CostMachineSection { Groups = [new MachineCostGroup { Rows =
            [
                new MachineCostRow { Sequence = 1, IsRegistered = true, MachineName = "เครื่องฉีด", MachineDetail = "เครื่องฉีด Haitian", Rcn = 6_660_000m, Fmv = 4_662_000m },
                new MachineCostRow { Sequence = 2, MachineName = null, MachineDetail = "เครื่องบด Shini", Rcn = 410_000m, Fmv = 163_590m }
            ] }] }]
        };
        const string call = "{{ include 'partials/book-funcs' }}{{ cms = model.cost_machine_sections[0]; cm_book = true }}{{ include 'partials/section-costmachine' }}";

        var html = await RenderAsync(call, model);

        string[] order = ["<div class=\"cm-cover\"", "<div style=\"break-before:page;\">\n  <table class=\"vt\" style=\"width:100%; margin-left:0;\">", "<th>เครื่องจักร</th>",
            "<td class=\"c\">1</td><td>เครื่องฉีด</td><td class=\"r\">6,660,000</td><td class=\"r\">4,662,000</td>",
            "<td class=\"c\">2</td><td>เครื่องบด Shini</td><td class=\"r\">410,000</td><td class=\"r\">163,590</td>",
            "<td colspan=\"2\" class=\"r\">รวม</td><td class=\"r\">7,070,000</td><td class=\"r\">4,825,590</td>", "<div class=\"landscape-page\">", "<div class=\"section-bar\">"];
        order.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);

        var legacy = await RenderAsync(call.Replace("; cm_book = true", ""), model);
        legacy.Should().NotContain("<th>เครื่องจักร</th>");
    }

    [Fact]
    public async Task The_conclusion_no_longer_prints_the_machine_list()
    {
        var html = await RenderAsync("{{ concl_no = '4.'; concl_id = 's4'; concl_machine = true; concl_construction = false; concl_block = false }}{{ include 'partials/book-funcs' }}{{ include 'partials/book-conclusion' }}",
            CostMachineBook(new MachineValueSummary()));

        html.Should().NotContain("<th>เครื่องจักร</th>");
    }

    [Fact]
    public async Task The_registration_number_may_wrap_inside_its_column()
    {
        var model = new AppraisalSummaryModel { CostMachineSections = [new CostMachineSection { Groups = [new MachineCostGroup
        {
            Rows = [new MachineCostRow { Sequence = 1, RegistrationNumber = "57-314-701-0026/2569-ABCDE" }]
        }] }] };

        var html = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}", model);

        html.Should().Contain("<td class=\"ctr cm-reg\">57-314-701-0026/2569-ABCDE</td>") // no nw: it wraps (break-all: not only at the hyphens)
            .And.Contain("td.cm-reg { word-break:break-all; }")
            .And.Contain("table-layout:fixed").And.Contain("<col style=\"width:90px\">");
    }

    [Fact]
    public void The_manufacturer_country_prints_as_its_thai_name_and_an_unknown_code_stays_as_is()
    {
        var names = CostMachineSectionLoader.NameMap([("DE", "เยอรมนี"), ("DE", "ซ้ำ"), ("JP", "ญี่ปุ่น")]);

        ParameterCodeFormatter.Translate("DE", names).Should().Be("เยอรมนี");
        ParameterCodeFormatter.Translate("jp", names).Should().Be("ญี่ปุ่น");
        ParameterCodeFormatter.Translate("ZZ", names).Should().Be("ZZ");
        ParameterCodeFormatter.Translate(null, names).Should().BeNull();
    }

    [Fact]
    public async Task The_machine_value_summary_table_spans_the_content_width_with_fixed_number_columns()
    {
        var html = await RenderAsync("{{ include 'partials/book-funcs' }}{{ grp = { group_number: 0 }; ref_pass = false; n6 = 0; h6 = '4.' }}{{ include 'partials/book-flow-methods' }}",
            CostMachineBook(new MachineValueSummary()));

        html.Should().Contain("style=\"width:100%; margin:6px 0 12px 0; table-layout:fixed;\">").And.Contain("<colgroup><col><col style=\"width:90px\"><col style=\"width:130px\"></colgroup>");
    }

    [Fact]
    public async Task The_group_remark_prints_outside_the_numbered_book_only()
    {
        var model = new AppraisalSummaryModel { CostMachineSections = [new CostMachineSection { Groups = [new MachineCostGroup
        {
            Rows = [CostRow(1, true, 1, 1m, 1m, "เครื่อง ก")], Remark = "ราคาอ้างอิงใบเสนอราคา"
        }] }] };

        var legacy = await RenderAsync("{{ cms = model.cost_machine_sections[0] }}{{ include 'partials/section-costmachine' }}", model);
        var book = await RenderAsync("{{ include 'partials/book-funcs' }}{{ cms = model.cost_machine_sections[0]; cm_book = true }}{{ include 'partials/section-costmachine' }}", model);

        legacy.Should().Contain("หมายเหตุและสมมติฐาน :").And.Contain("ราคาอ้างอิงใบเสนอราคา");
        book.Should().NotContain("หมายเหตุและสมมติฐาน :").And.NotContain("ราคาอ้างอิงใบเสนอราคา");
    }

    [Fact]
    public async Task The_general_part_counts_the_document_and_not_installed_rows_in_machines_and_prints_the_market_demand_as_a_note_under_its_row()
    {
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-general' }}",
            new AppraisalSummaryModel { MachineSection = new MachineSection { AppraisedByDocumentCount = 2, NotInstalledCount = 1, MarketDemandAvailable = true, MarketDemand = "ตลาดมือสองมีต่อเนื่อง" } });

        html.Should().Contain("จำนวน 2 เครื่อง").And.Contain("จำนวน 1 เครื่อง").And.NotContain("รายการ</span>")
            .And.NotContain("vk-sub")
            .And.Contain("<span class=\"note\">ตลาดมือสองมีต่อเนื่อง</span>");

        var blank = await RenderAsync(Funcs + "{{ include 'partials/book-machine-general' }}", new AppraisalSummaryModel { MachineSection = new MachineSection() });
        blank.Should().NotContain("class=\"note\">-");
    }

    [Fact]
    public async Task The_machine_block_labels_the_manufacturer_ประเทศผู้ผลิต()
    {
        var m = new MachineSection { Machines = [new MachineRow { Sequence = 1, Quantity = 1, MachineName = "ปั๊ม", Manufacturer = "เยอรมนี" }] };
        var html = await RenderAsync(Funcs + "{{ include 'partials/book-machine-block' }}", new AppraisalSummaryModel { MachineSection = m });

        html.Should().Contain("<span>ประเทศผู้ผลิต</span><span>:</span><span>เยอรมนี</span>").And.NotContain("<span>ผู้ผลิต</span>");
    }

    [Theory]
    [InlineData("condo")]
    [InlineData("standard")]
    public async Task The_condo_part_has_no_red_placeholder_rows_no_project_area_row_and_three_full_floor_material_rows(string bodyType)
    {
        var condo = new CondoSection { CondoName = "คอนโดตัวอย่าง", GroundFloorMaterial = "หินอ่อน", UpperFloorMaterial = "ไม้ปาร์เก้", BathroomFloorMaterial = null, Decoration = "ตกแต่งครบ" };
        var html = await RenderAsync("{{ include 'partials/book-flow-main' }}", new AppraisalSummaryModel { BodyType = bodyType, CondoSection = condo });

        foreach (var gone in new[] { "ทรัพย์สินอยู่ในพื้นที่", "ความเจริญของพื้นที่", "ตรวจสอบจาก", "<span class=\"l\">เนื้อที่</span>", "<span class=\"l miss\">ผนัง", "ฝ้าเพดาน", "<span class=\"l miss\">ประตู", "หน้าต่าง", "สุขภัณฑ์" })
            html.Should().NotContain(gone);

        html.Should().Contain("<span class=\"l\">วัสดุปูพื้นชั้นล่าง</span><span class=\"c\">:</span><span class=\"v\">หินอ่อน</span>")
            .And.Contain("<span class=\"l\">วัสดุปูพื้นชั้นบน</span><span class=\"c\">:</span><span class=\"v\">ไม้ปาร์เก้</span>")
            .And.Contain("<span class=\"l\">วัสดุปูพื้นห้องน้ำ</span><span class=\"c\">:</span><span class=\"v\">-</span>")   // empty: a normal dash, not red
            .And.Contain("<span class=\"l\">การตกแต่ง</span><span class=\"c\">:</span><span class=\"v\">ตกแต่งครบ</span>")
            .And.NotContain("พื้นห้องน้ำ</span><span class=\"c miss\">");
        new[] { "การตกแต่ง</span>", "วัสดุปูพื้นชั้นล่าง</span>", "วัสดุปูพื้นชั้นบน</span>", "วัสดุปูพื้นห้องน้ำ</span>" }
            .Select(m => html.IndexOf(m, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);   // decoration first, then the three floors
    }
}
