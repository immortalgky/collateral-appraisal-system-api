namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

/// <summary>The texts as stored after the update (same shape as the GET).</summary>
public record UpdateReportIntroResponse(string? Assignment, string? ValuationPurpose, string? PropertyCharacteristics);
