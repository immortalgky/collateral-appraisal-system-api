using Dapper;

namespace Appraisal.Application.Features.Appraisals.GetValuationCorrection;

/// <summary>
/// One read with Dapper, no tracked aggregate: the valuation columns come from a LEFT JOIN, so an appraisal with
/// no valuation row yet still returns (its columns null) and only a missing appraisal is a 404.
/// </summary>
public class GetValuationCorrectionQueryHandler(ISqlConnectionFactory connectionFactory)
    : IQueryHandler<GetValuationCorrectionQuery, GetValuationCorrectionResult>
{
    public async Task<GetValuationCorrectionResult> Handle(
        GetValuationCorrectionQuery query,
        CancellationToken cancellationToken)
    {
        var connection = connectionFactory.GetOpenConnection();

        return await connection.QuerySingleOrDefaultAsync<GetValuationCorrectionResult>(
                   new CommandDefinition(
                       """
                       SELECT
                           a.[Id] AS AppraisalId,
                           RTRIM(a.[Status]) AS Status,
                           va.[ValuationApproach],
                           va.[ValuationDate],
                           va.[AppraisedValue],
                           va.[ForcedSaleValue],
                           va.[InsuranceValue],
                           va.[MachineryInsuranceValue],
                           va.[ForceSaleRate],
                           va.[Currency],
                           va.[AppraiserOpinion],
                           va.[ValuationNotes],
                           CAST(CASE WHEN EXISTS (
                               SELECT 1
                               FROM [appraisal].[PropertyGroups] pg
                               JOIN [appraisal].[PropertyGroupItems] gi ON gi.[PropertyGroupId] = pg.[Id]
                               JOIN [appraisal].[AppraisalProperties] p ON p.[Id] = gi.[AppraisalPropertyId]
                               WHERE pg.[AppraisalId] = a.[Id] AND p.[PropertyType] IN ('MAC', 'VEH', 'VES')
                           ) THEN 1 ELSE 0 END AS bit) AS HasMachinery,
                           a.[CompletedAt],
                           a.[CreatedAt]
                       FROM [appraisal].[Appraisals] a
                       LEFT JOIN [appraisal].[ValuationAnalyses] va ON va.[AppraisalId] = a.[Id]
                       WHERE a.[Id] = @AppraisalId AND a.[IsDeleted] = 0
                       """,
                       new { query.AppraisalId },
                       cancellationToken: cancellationToken))
               ?? throw new NotFoundException("Appraisal", query.AppraisalId);
    }
}
