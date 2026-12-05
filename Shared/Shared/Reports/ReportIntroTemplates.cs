using System.Data;
using Dapper;

namespace Shared.Reports;

/// <summary>
/// The Section 1.1 / 1.2 wording, filled from app data. Pure, so the text is unit-testable. Shared by the Appraisal module (GET report-intro/suggested) and the Reporting
/// module (the live preview / seed of the intro page), which cannot reference each other.
/// </summary>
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

/// <summary>
/// Reads the latest live assignment and the customers in one round trip and fills the Section 1.1 / 1.2 templates (<see cref="ReportIntroTemplates"/>). Nothing is stored.
/// </summary>
public static class ReportIntroSuggestions
{
    // Column order matches the SELECT below (Dapper binds positional records by order).
    private sealed record AssignmentRow(string AssignmentType, DateTime? AssignedAt, string? CompanyName);

    /// <summary>The suggested 1.1 and 1.2 texts; null when the appraisal does not exist (or is deleted).</summary>
    public static async Task<(string Assignment, string ValuationPurpose)?> LoadAsync(IDbConnection connection, Guid appraisalId, CancellationToken cancellationToken = default)
    {
        // AssigneeCompanyId is a string, so TRY_CONVERT keeps a malformed value from failing the
        // batch; it just yields no company. Company name: Thai first, as the book itself does.
        // Customers are in entry order (Id), as vw_MeetingAgenda does: the first is the primary one.
        const string sql = """
                           SELECT COUNT(1) FROM appraisal.Appraisals WHERE Id = @AppraisalId AND IsDeleted = 0;

                           SELECT TOP 1
                               aa.AssignmentType,
                               aa.AssignedAt,
                               COALESCE(NULLIF(c.NameLocal, N''), c.Name) AS CompanyName
                           FROM appraisal.AppraisalAssignments aa
                           LEFT JOIN auth.Companies c ON c.Id = TRY_CONVERT(uniqueidentifier, aa.AssigneeCompanyId)
                           WHERE aa.AppraisalId = @AppraisalId
                             AND aa.AssignmentStatus NOT IN ('Rejected', 'Cancelled')
                           ORDER BY aa.CreatedAt DESC, aa.Id DESC; -- AssignedAt is NULL until Assign(), and NULLs sort last

                           SELECT rc.Name
                           FROM request.RequestCustomers rc
                           WHERE rc.RequestId = (
                               SELECT a2.RequestId
                               FROM appraisal.Appraisals a2
                               WHERE a2.Id = @AppraisalId AND a2.IsDeleted = 0)
                           ORDER BY rc.Id;
                           """;

        await using var reader = await connection.QueryMultipleAsync(new CommandDefinition(sql, new { AppraisalId = appraisalId }, cancellationToken: cancellationToken));

        if (await reader.ReadSingleAsync<int>() == 0)
            return null;

        var assignment = await reader.ReadFirstOrDefaultAsync<AssignmentRow>();
        var customers = (await reader.ReadAsync<string>()).ToList();

        // No assignment yet reads as the bank's own appraisal, same as the book header.
        var isExternal = string.Equals(assignment?.AssignmentType, "External", StringComparison.OrdinalIgnoreCase);

        return ReportIntroTemplates.Build(isExternal, assignment?.CompanyName, assignment?.AssignedAt, customers);
    }
}
