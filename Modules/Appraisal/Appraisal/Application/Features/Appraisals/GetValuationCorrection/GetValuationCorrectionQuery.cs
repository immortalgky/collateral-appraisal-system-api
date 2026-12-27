namespace Appraisal.Application.Features.Appraisals.GetValuationCorrection;

/// <summary>
/// Every correctable column of the appraisal's valuation row, plus whether the appraisal has machinery (so the
/// page knows whether to offer the machinery insurance field).
/// </summary>
public record GetValuationCorrectionQuery(Guid AppraisalId) : IQuery<GetValuationCorrectionResult>;
