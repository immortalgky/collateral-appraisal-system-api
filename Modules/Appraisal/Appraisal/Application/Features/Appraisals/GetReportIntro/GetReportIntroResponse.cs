namespace Appraisal.Application.Features.Appraisals.GetReportIntro;

/// <summary>1.1 assignment, 1.2 valuation purpose, 1.4 property characteristics. All null when nothing has been saved yet.</summary>
public record GetReportIntroResponse(string? Assignment, string? ValuationPurpose, string? PropertyCharacteristics);
