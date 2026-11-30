using Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

namespace Appraisal.Tests.Application.Features;

public class ReportIntroTemplatesTests
{
    private const string Bank = ReportIntroTemplates.BankName;

    [Fact]
    public void External_with_two_customers_fills_both_texts()
    {
        var (assignment, purpose) = ReportIntroTemplates.Build(
            true, "บริษัท เอ จำกัด", new DateTime(2024, 8, 24), ["นาย ข", "นาย ก"]);

        Assert.Equal(
            $"ตามที่ บริษัท เอ จำกัด ได้รับการว่าจ้างให้ทำการประเมินมูลค่าทรัพย์สินจาก {Bank} เมื่อวันที่ 24 สิงหาคม 2567",
            assignment);
        var lines = purpose.Split('\n');
        Assert.Equal("บริษัท เอ จำกัด ได้รับการว่าจ้างให้ทำการประเมินมูลค่าทรัพย์สินโดยมีวัตถุประสงค์เพื่อทราบมูลค่าทรัพย์สินและเพื่อขอสินเชื่อ", lines[0]);
        Assert.Equal("", lines[1]);
        Assert.Equal($"1. {Bank}", lines[3]);
        Assert.Equal("2. นาย ข", lines[4]);
        Assert.Equal("3. นาย ก", lines[5]);
        Assert.StartsWith("การนำรายงานนี้ไปใช้ประโยชน์", lines[6]);
        Assert.Equal(7, lines.Length);
    }

    private const string Dept = ReportIntroTemplates.InternalDepartment;

    [Fact]
    public void Internal_uses_department_wording_for_both_texts()
    {
        var (assignment, purpose) = ReportIntroTemplates.Build(
            false, "ignored", new DateTime(2024, 8, 24), ["นาย ก"]);

        Assert.Equal(
            $"ตามที่ {Dept} {Bank} ได้รับมอบหมายให้ทำการประเมินมูลค่าทรัพย์สิน เมื่อวันที่ 24 สิงหาคม 2567",
            assignment);

        var lines = purpose.Split('\n');
        Assert.Equal(
            $"{Dept} {Bank} ได้ทำการประเมินมูลค่าทรัพย์สินโดยมีวัตถุประสงค์เพื่อทราบมูลค่าทรัพย์สินและเพื่อประกอบการพิจารณาสินเชื่อของธนาคาร",
            lines[0]);
        Assert.Equal("", lines[1]);
        Assert.Equal("โดยมีบุคคลผู้ที่เกี่ยวข้องในการใช้รายงานนี้ ได้แก่", lines[2]);
        Assert.Equal($"1. {Bank}", lines[3]);
        Assert.Equal("2. นาย ก", lines[4]);
        Assert.StartsWith("การนำรายงานนี้ไปใช้ประโยชน์", lines[5]);
        Assert.Equal(6, lines.Length);
    }

    [Fact]
    public void Internal_with_pending_assignment_prints_ellipsis_date()
    {
        var (assignment, _) = ReportIntroTemplates.Build(false, null, null, []);

        Assert.Equal(
            $"ตามที่ {Dept} {Bank} ได้รับมอบหมายให้ทำการประเมินมูลค่าทรัพย์สิน เมื่อวันที่ ……",
            assignment);
    }

    [Fact]
    public void Missing_date_and_company_print_ellipsis()
    {
        var (assignment, purpose) = ReportIntroTemplates.Build(true, null, null, []);

        Assert.Equal(
            $"ตามที่ …… ได้รับการว่าจ้างให้ทำการประเมินมูลค่าทรัพย์สินจาก {Bank} เมื่อวันที่ ……",
            assignment);
        Assert.StartsWith("…… ได้รับการว่าจ้าง", purpose);
    }

    [Fact]
    public void Zero_customers_lists_only_the_bank_and_blank_names_are_skipped()
    {
        var (_, purpose) = ReportIntroTemplates.Build(false, null, null, ["  ", null]);

        Assert.Contains($"1. {Bank}\nการนำรายงานนี้", purpose);
        Assert.DoesNotContain("2. ", purpose);
    }
}
