using FluentAssertions;
using Reporting.Application.Providers.Sections;

namespace Reporting.Tests;

/// <summary>The machinery description's opening paragraph: counts (blank quantity = 1), found = not สำรวจไม่พบ (03), one line per group when 2+ groups hold machines.</summary>
public class MachineSummaryTextTests
{
    private static MachineSummaryText.Row M(int? group = 1, string? name = null, int? qty = 1, string? use = "01") => new(group, name, qty, use);

    [Fact]
    public void One_group_prints_only_the_total_line()
    {
        var text = MachineSummaryText.Build("ผลิตชิ้นส่วนพลาสติก", [M(1, "กลุ่ม A", 8), M(1, "กลุ่ม A", 4, "03")]);

        text.Should().Be("เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักรใช้ในอุตสาหกรรมผลิตชิ้นส่วนพลาสติก จำนวน 12 เครื่อง สำรวจพบ 8 เครื่อง");
    }

    [Fact]
    public void Two_groups_add_one_line_each_ordered_by_group_number()
    {
        var text = MachineSummaryText.Build("ผลิตชิ้นส่วนพลาสติก",
            [M(3, "เครื่องจักรสนับสนุน", 4, "03"), M(3, "เครื่องจักรสนับสนุน", 2), M(2, "สายการผลิต", 6)]);

        text.Should().Be(
            "เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักรใช้ในอุตสาหกรรมผลิตชิ้นส่วนพลาสติก จำนวน 12 เครื่อง สำรวจพบ 8 เครื่อง ประกอบด้วย\n" +
            "(1)  สายการผลิต จำนวน 6 เครื่อง สำรวจพบ 6 เครื่อง\n" +
            "(2)  เครื่องจักรสนับสนุน จำนวน 6 เครื่อง สำรวจพบ 2 เครื่อง");
    }

    [Fact]
    public void A_blank_group_name_reads_group_n()
    {
        var text = MachineSummaryText.Build("x", [M(1, " "), M(4, null)]);

        text.Should().Contain("(1)  กลุ่มที่ 1 จำนวน 1 เครื่อง").And.Contain("(2)  กลุ่มที่ 4 จำนวน 1 เครื่อง");
    }

    [Fact]
    public void A_blank_quantity_counts_one_machine()
    {
        MachineSummaryText.Build("x", [M(1, null, null), M(1, null, null, "03")])
            .Should().EndWith("จำนวน 2 เครื่อง สำรวจพบ 1 เครื่อง");
    }

    [Fact]
    public void A_blank_condition_counts_as_found()
    {
        MachineSummaryText.Build("x", [M(1, null, 3, null)]).Should().EndWith("จำนวน 3 เครื่อง สำรวจพบ 3 เครื่อง");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_industry_drops_the_industry_words(string? industry)
    {
        MachineSummaryText.Build(industry, [M()])
            .Should().Be("เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักร จำนวน 1 เครื่อง สำรวจพบ 1 เครื่อง");
    }

    [Fact]
    public void A_machine_outside_every_group_forms_its_own_unnamed_line()
    {
        var text = MachineSummaryText.Build("x", [M(null, null, 2), M(2, "สายการผลิต", 1)]);

        text.Should().Contain("(1)  ทรัพย์สินที่ไม่ได้จัดกลุ่ม จำนวน 2 เครื่อง").And.Contain("(2)  สายการผลิต จำนวน 1 เครื่อง");
    }

    [Theory]
    [InlineData("อุตสาหกรรมผลิตชิ้นส่วนพลาสติก (ฉีดขึ้นรูป)", "เครื่องจักรใช้ในอุตสาหกรรมผลิตชิ้นส่วนพลาสติก (ฉีดขึ้นรูป)")]
    [InlineData("ในอุตสาหกรรม ผลิตชิ้นส่วนพลาสติก", "เครื่องจักรใช้ในอุตสาหกรรมผลิตชิ้นส่วนพลาสติก")]
    [InlineData("โรงไฟฟ้าพลังงานชีวมวล", "เครื่องจักรใช้ในอุตสาหกรรมโรงไฟฟ้าพลังงานชีวมวล")]
    public void An_industry_that_already_starts_with_the_word_is_not_repeated(string typed, string expectedKind)
    {
        MachineSummaryText.Build(typed, [M()]).Should().Be($"เครื่องจักรที่ประเมินมูลค่า คือ {expectedKind} จำนวน 1 เครื่อง สำรวจพบ 1 เครื่อง");
    }

    [Fact]
    public void An_industry_that_is_only_the_word_counts_as_blank()
    {
        MachineSummaryText.Build("อุตสาหกรรม", [M()]).Should().Be("เครื่องจักรที่ประเมินมูลค่า คือ เครื่องจักร จำนวน 1 เครื่อง สำรวจพบ 1 เครื่อง");
    }

    [Fact]
    public void No_machine_rows_gives_no_text()
    {
        MachineSummaryText.Build("x", []).Should().BeNull();
    }
}
