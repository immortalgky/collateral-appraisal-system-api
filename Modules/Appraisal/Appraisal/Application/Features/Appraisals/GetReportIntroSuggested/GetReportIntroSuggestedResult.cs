namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

/// <summary>
/// Suggested text for report intro 1.1 and 1.2. Suggestions only — the stored
/// <c>AppraisalReportIntro</c> keeps whatever the appraiser typed.
/// </summary>
/// <param name="Assignment">Always filled: external names the company; internal (or no assignment) uses the bank appraisal-department wording.</param>
public record GetReportIntroSuggestedResult(
    string? Assignment,
    string? ValuationPurpose
);
