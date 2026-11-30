namespace Appraisal.Application.Features.Appraisals.GetReportIntro;

/// <summary>The stored report intro texts. All null when nothing has been saved yet.</summary>
public record GetReportIntroResult(string? Assignment, string? ValuationPurpose, string? PropertyCharacteristics);
