namespace Appraisal.Application.Features.Appraisals.GetValuationCorrection;

/// <summary>
/// Every correctable column of the valuation row plus what the correction form needs to validate before submitting.
/// All valuation columns are null when the appraisal has no ValuationAnalyses row yet (not priced).
/// </summary>
public record GetValuationCorrectionResult(
    Guid AppraisalId,
    string Status,
    string? ValuationApproach,
    DateTime? ValuationDate,
    decimal? AppraisedValue,
    decimal? ForcedSaleValue,
    decimal? InsuranceValue,
    decimal? MachineryInsuranceValue,
    decimal? ForceSaleRate,
    string? Currency,
    string? AppraiserOpinion,
    string? ValuationNotes,
    bool HasMachinery,
    DateTime? CompletedAt,
    DateTime CreatedAt);
