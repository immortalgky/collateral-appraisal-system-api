namespace Appraisal.Application.Features.Appraisals.CorrectValuationData;

/// <summary>
/// Outcome of a correction. <see cref="ChangedFields"/> are the diff paths that were written to the audit
/// trail (<c>Valuation.ValuationDate</c>, <c>Valuation.InsuranceValue</c>, ...).
/// </summary>
public record CorrectValuationDataResult(int ChangedFieldCount, IReadOnlyList<string> ChangedFields);
