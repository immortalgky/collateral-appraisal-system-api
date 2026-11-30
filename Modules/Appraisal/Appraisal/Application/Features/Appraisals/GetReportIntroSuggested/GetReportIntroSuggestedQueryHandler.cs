using Dapper;

namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

/// <summary>
/// Reads the latest live assignment and the customers in one round trip and
/// fills the Section 1.1 / 1.2 templates. Nothing is stored.
/// </summary>
public class GetReportIntroSuggestedQueryHandler(
    ISqlConnectionFactory sqlConnectionFactory
) : IQueryHandler<GetReportIntroSuggestedQuery, GetReportIntroSuggestedResult>
{
    // Column order matches the SELECT below (Dapper binds positional records by order).
    private sealed record AssignmentRow(
        string AssignmentType,
        DateTime? AssignedAt,
        string? CompanyName);

    public async Task<GetReportIntroSuggestedResult> Handle(
        GetReportIntroSuggestedQuery query,
        CancellationToken cancellationToken)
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

        var connection = sqlConnectionFactory.GetOpenConnection();

        await using var reader = await connection.QueryMultipleAsync(
            new CommandDefinition(
                sql,
                new { query.AppraisalId },
                cancellationToken: cancellationToken));

        if (await reader.ReadSingleAsync<int>() == 0)
            throw new AppraisalNotFoundException(query.AppraisalId);

        var assignment = await reader.ReadFirstOrDefaultAsync<AssignmentRow>();
        var customers = (await reader.ReadAsync<string>()).ToList();

        // No assignment yet reads as the bank's own appraisal, same as the book header.
        var isExternal = string.Equals(assignment?.AssignmentType, "External", StringComparison.OrdinalIgnoreCase);

        var (assignmentText, purposeText) = ReportIntroTemplates.Build(
            isExternal, assignment?.CompanyName, assignment?.AssignedAt, customers);

        return new GetReportIntroSuggestedResult(assignmentText, purposeText);
    }
}
