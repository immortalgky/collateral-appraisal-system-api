namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

/// <summary>Null keeps the stored text, an empty string clears it.</summary>
public record UpdateReportIntroRequest(
    string? Assignment = null,
    string? ValuationPurpose = null,
    string? PropertyCharacteristics = null
);
