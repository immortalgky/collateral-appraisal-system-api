using Shared.Data;

namespace Appraisal.Application.Features.DecisionSummary;

internal static class MachineryInsuranceCalculator
{
    /// <summary>
    /// ทุนประกันภัยเครื่องจักร for NON-BLOCK appraisals, stored in ValuationAnalyses.MachineryInsuranceValue (never in
    /// InsuranceValue, which is buildings + condos). Per machinery group (MAC, and the VEH / VES groups the machine summary form also prints; no cost method for those, so the group value): when its machinery cost method is
    /// selected (in a selected approach), the sum of each machine's typed value, else its FMV; otherwise the group's
    /// appraisal value. Null when no machinery group has a pricing analysis.
    ///
    /// KEEP IN SYNC with Application/Services/AppraisalValuationSummaryService.cs, which computes the same figure in
    /// LINQ over tracked entities pre-save.
    /// </summary>
    internal static Task<decimal?> ComputeAsync(ISqlConnectionFactory connectionFactory, Guid appraisalId)
    {
        // UNION ALL, never UNION: UNION would dedupe two groups that happen to carry an identical amount.
        const string sql = """
            SELECT CASE WHEN EXISTS (
                       SELECT 1
                       FROM appraisal.PropertyGroups pg
                       JOIN appraisal.PricingAnalysis pa ON pa.AnchorId = pg.Id AND pa.SubjectType = 0
                       WHERE pg.AppraisalId = @AppraisalId
                         AND EXISTS (SELECT 1 FROM appraisal.PropertyGroupItems gi
                                     JOIN appraisal.AppraisalProperties mp ON mp.Id = gi.AppraisalPropertyId
                                     WHERE gi.PropertyGroupId = pg.Id AND mp.PropertyType IN ('MAC', 'VEH', 'VES')))
                   THEN (
                SELECT ISNULL(SUM(x.InsuranceValue), 0)
                FROM (
                    -- Selected machinery cost method (in a selected approach): one row per machine.
                    -- no FMV (not valued, or locked) = 0, even with a typed value; KEEP IN SYNC with MachineCostItem.EffectiveInsuranceValue
                    SELECT CASE WHEN mci.FairMarketValue IS NULL THEN 0 ELSE COALESCE(mci.InsuranceValue, mci.FairMarketValue) END AS InsuranceValue
                    FROM appraisal.PropertyGroups pg
                    JOIN appraisal.PricingAnalysis pa ON pa.AnchorId = pg.Id AND pa.SubjectType = 0
                    JOIN appraisal.PricingAnalysisApproaches pap ON pap.PricingAnalysisId = pa.Id AND pap.IsSelected = 1
                    JOIN appraisal.PricingAnalysisMethods pm
                           ON pm.ApproachId = pap.Id AND pm.IsSelected = 1 AND pm.MethodType = 'MachineryCost'
                    JOIN appraisal.MachineCostItems mci ON mci.PricingMethodId = pm.Id
                    WHERE pg.AppraisalId = @AppraisalId
                      AND EXISTS (SELECT 1 FROM appraisal.PropertyGroupItems gi
                                  JOIN appraisal.AppraisalProperties mp ON mp.Id = gi.AppraisalPropertyId
                                  WHERE gi.PropertyGroupId = pg.Id AND mp.PropertyType IN ('MAC', 'VEH', 'VES'))

                    UNION ALL

                    -- Machinery group with no selected machinery cost method: the group's appraisal value.
                    SELECT COALESCE(pa.FinalAppraisedValue, 0) AS InsuranceValue
                    FROM appraisal.PropertyGroups pg
                    JOIN appraisal.PricingAnalysis pa ON pa.AnchorId = pg.Id AND pa.SubjectType = 0
                    WHERE pg.AppraisalId = @AppraisalId
                      AND EXISTS (SELECT 1 FROM appraisal.PropertyGroupItems gi
                                  JOIN appraisal.AppraisalProperties mp ON mp.Id = gi.AppraisalPropertyId
                                  WHERE gi.PropertyGroupId = pg.Id AND mp.PropertyType IN ('MAC', 'VEH', 'VES'))
                      AND NOT EXISTS (SELECT 1
                                      FROM appraisal.PricingAnalysisApproaches pap
                                      JOIN appraisal.PricingAnalysisMethods pm
                                             ON pm.ApproachId = pap.Id AND pm.IsSelected = 1 AND pm.MethodType = 'MachineryCost'
                                      WHERE pap.PricingAnalysisId = pa.Id AND pap.IsSelected = 1)
                ) x) END
            """;

        return connectionFactory.QueryFirstOrDefaultAsync<decimal?>(sql, new { AppraisalId = appraisalId });
    }
}
