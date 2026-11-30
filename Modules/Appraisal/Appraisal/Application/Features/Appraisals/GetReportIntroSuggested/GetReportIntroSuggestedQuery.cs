namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

/// <summary>
/// Query to fill the Section 1.1 / 1.2 text templates with the appraisal's own data, so the
/// appraiser starts from a draft instead of a blank field.
/// </summary>
public record GetReportIntroSuggestedQuery(
    Guid AppraisalId
) : IQuery<GetReportIntroSuggestedResult>;
