namespace Appraisal.Application.Features.PricingAnalysis.GetMachineCostItems;

public record GetMachineCostItemsResult(
    List<MachineCostItemDto> Items,
    decimal TotalFmv,
    string? Remark,
    decimal? IndicatedValue,
    decimal? FinalValueOverride
);

public record MachineCostItemDto(
    Guid Id,
    Guid AppraisalPropertyId,
    string? PropertyName,
    int DisplaySequence,
    decimal? RcnReplacementCost,
    decimal? LifeSpanYears,
    decimal ConditionFactor,
    decimal FunctionalObsolescence,
    decimal EconomicObsolescence,
    decimal? FairMarketValue,
    bool MarketDemandAvailable,
    string? Notes,
    // The stored typed value; null stays null so the client can tell typed from the FMV default.
    decimal? InsuranceValue
);
