namespace Appraisal.Application.Features.Appraisals.GetReportIntroSuggested;

/// <summary>Suggested text for Section 1.1 (assignment) and 1.2 (valuation purpose).</summary>
/// <param name="Assignment">Always filled: external names the company; internal (or no assignment) uses the bank appraisal-department wording.</param>
public record GetReportIntroSuggestedResponse(
    string? Assignment,
    string? ValuationPurpose
);
