using System.Data;
using Reporting.Application.Formatting;
using Reporting.Application.Models;

namespace Reporting.Application.Providers;

/// <summary>
/// The company letter's ค่าพิกัด GPS and วิธีการประเมินมูลค่า for a block (project) appraisal. The normal books read them from the property groups
/// (the lands / condo, and the groups' pricing analyses); a block appraisal has neither: its coordinates are the project's and it is priced per
/// ProjectModel (PricingAnalysis SubjectType 1, AnchorId = ProjectModels.Id), so the model analyses' selected approaches stand in.
/// </summary>
internal static class BlockLetterFacts
{
    /// <summary>The approach types the models selected (one entry per selected approach, models in book order). The coordinates are the loaded project's (BlockSection.Project).</summary>
    internal static async Task<IReadOnlyList<string?>> LoadApproachTypesAsync(
        IDbConnection connection, Guid appraisalId, CancellationToken ct)
    {
        // Models in the order the book lists them (BlockBookSectionLoader: ModelName, Id); inside a model the approaches in creation order.
        return (await Dapper.SqlMapper.QueryAsync<string?>(connection, new Dapper.CommandDefinition(
            """
            SELECT paa.ApproachType
            FROM appraisal.Projects p
            JOIN appraisal.ProjectModels pm ON pm.ProjectId = p.Id
            -- the analysis the book prices the model from (BlockBookSectionLoader: the newest, TOP 1 ORDER BY CreatedAt DESC, Id)
            CROSS APPLY (SELECT TOP 1 pa.Id FROM appraisal.PricingAnalysis pa
                         WHERE pa.AnchorId = pm.Id AND pa.SubjectType = 1
                         ORDER BY pa.CreatedAt DESC, pa.Id) latest
            JOIN appraisal.PricingAnalysisApproaches paa ON paa.PricingAnalysisId = latest.Id
            WHERE p.AppraisalId = @appraisalId AND paa.IsSelected = 1
            ORDER BY pm.ModelName, pm.Id, CASE WHEN paa.CreatedAt IS NULL THEN 1 ELSE 0 END, paa.CreatedAt, paa.ApproachType, paa.Id
            """, new { appraisalId }, cancellationToken: ct))).ToList();
    }

    /// <summary>Fills the letter's rows from the project's coordinates and <see cref="LoadApproachTypesAsync"/>: the coordinates in the book's usual form, and each selected approach once.</summary>
    internal static void Apply(AppraisalSummaryModel model, decimal? latitude, decimal? longitude, IReadOnlyList<string?> approachTypes)
    {
        model.Gps ??= ThaiAddressFormatter.FormatGps(latitude, longitude);
        model.PriceMethod ??= ExternalBookBuilder.SelectedApproachLine(approachTypes);
        model.ApproachMethodsText ??= PricingNarrative.SelectedApproaches(approachTypes);
    }
}
