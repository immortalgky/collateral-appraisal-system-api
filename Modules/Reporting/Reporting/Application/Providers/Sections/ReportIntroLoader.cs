using System.Data;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers.Sections;

/// <summary>Reads the report intro texts of an appraisal (appraisal.AppraisalReportIntros, one row per appraisal). No row = a section of nulls.</summary>
internal static class ReportIntroLoader
{
    /// <summary>
    /// The bank's appraisal department, named first in the date sentence (part 3) of an internal book, as in the assignment suggestion. The same text as
    /// <c>ReportIntroTemplates.InternalDepartment</c> in the Appraisal module (which builds the 1.1 / 1.2 suggestions); the modules cannot
    /// reference each other, so this is its twin — change both together.
    /// </summary>
    public const string InternalDepartment = "ฝ่ายประเมินราคาทรัพย์สิน";

    /// <summary>The date sentence's appraiser: external = the company name as the book has it; internal = the department, then the bank name. Null when there is no name.</summary>
    internal static string? SurveyAppraiser(bool isExternal, string? appraiser) =>
        string.IsNullOrWhiteSpace(appraiser) ? null : isExternal ? appraiser : $"{InternalDepartment} {appraiser}";

    public static async Task<ReportIntroSection> LoadAsync(IDbConnection connection, Guid appraisalId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT Assignment, ValuationPurpose, PropertyCharacteristics
            FROM appraisal.AppraisalReportIntros
            WHERE AppraisalId = @AppraisalId
            """;

        var row = await connection.QueryFirstOrDefaultAsync<ReportIntroSection>(
            new CommandDefinition(sql, new { AppraisalId = appraisalId }, cancellationToken: ct));
        return row ?? new ReportIntroSection();
    }
}
