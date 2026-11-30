namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

/// <summary>The Section 1.1 / 1.2 wording, filled from app data. Pure, so the text is unit-testable.</summary>
public static class ReportIntroTemplates
{
    public const string BankName = "ธนาคารแลนด์ แอนด์ เฮ้าส์ จำกัด (มหาชน)";

    /// <summary>The bank's own appraisal department, named as the appraiser for internal assignments.</summary>
    public const string InternalDepartment = "ฝ่ายประเมินราคาทรัพย์สิน";

    /// <summary>Printed in place of any value the app does not have.</summary>
    public const string Blank = "……";

    private static readonly string[] ThaiMonths =
    [
        "มกราคม", "กุมภาพันธ์", "มีนาคม", "เมษายน", "พฤษภาคม", "มิถุนายน",
        "กรกฎาคม", "สิงหาคม", "กันยายน", "ตุลาคม", "พฤศจิกายน", "ธันวาคม"
    ];

    /// <param name="isExternal">
    /// False for an internal (or missing) assignment: the appraiser is the bank's appraisal department,
    /// and 1.1 and the first line of 1.2 use their own internal wording.
    /// </param>
    /// <param name="companyName">External appraiser name; ignored when internal.</param>
    public static (string Assignment, string ValuationPurpose) Build(
        bool isExternal,
        string? companyName,
        DateTime? assignedAt,
        IEnumerable<string?> customers)
    {
        var appraiser = isExternal ? OrBlank(companyName) : $"{InternalDepartment} {BankName}";

        // Buddhist-era date built by hand so it does not depend on the server's culture data.
        var assignedDate = assignedAt is { } d
            ? $"{d.Day} {ThaiMonths[d.Month - 1]} {d.Year + 543}"
            : Blank;

        var lines = new List<string>
        {
            isExternal
                ? $"{appraiser} ได้รับการว่าจ้างให้ทำการประเมินมูลค่าทรัพย์สินโดยมีวัตถุประสงค์เพื่อทราบมูลค่าทรัพย์สินและเพื่อขอสินเชื่อ"
                : $"{appraiser} ได้ทำการประเมินมูลค่าทรัพย์สินโดยมีวัตถุประสงค์เพื่อทราบมูลค่าทรัพย์สินและเพื่อประกอบการพิจารณาสินเชื่อของธนาคาร",
            "",
            "โดยมีบุคคลผู้ที่เกี่ยวข้องในการใช้รายงานนี้ ได้แก่",
            $"1. {BankName}"
        };

        var n = 2;
        foreach (var name in customers.Select(c => c?.Trim()).Where(c => !string.IsNullOrEmpty(c)))
            lines.Add($"{n++}. {name}");

        lines.Add("การนำรายงานนี้ไปใช้ประโยชน์ ตามวัตถุประสงค์และผู้ที่เกี่ยวข้องตามที่ระบุไว้ข้างต้นเท่านั้นไม่อาจใช้ได้กับวัตถุประสงค์อื่นและผู้ใช้ประโยชน์รายอื่นที่ไม่ได้ระบุไว้ในรายงานฉบับนี้");

        var assignment = isExternal
            ? $"ตามที่ {appraiser} ได้รับการว่าจ้างให้ทำการประเมินมูลค่าทรัพย์สินจาก {BankName} เมื่อวันที่ {assignedDate}"
            : $"ตามที่ {appraiser} ได้รับมอบหมายให้ทำการประเมินมูลค่าทรัพย์สิน เมื่อวันที่ {assignedDate}";

        return (assignment, string.Join("\n", lines));
    }

    private static string OrBlank(string? s) => string.IsNullOrWhiteSpace(s) ? Blank : s.Trim();
}
