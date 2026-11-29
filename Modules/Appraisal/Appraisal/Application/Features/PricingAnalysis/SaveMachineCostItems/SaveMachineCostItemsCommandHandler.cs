using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Events;
using Appraisal.Domain.Services;
using Shared.CQRS;

namespace Appraisal.Application.Features.PricingAnalysis.SaveMachineCostItems;

/// <summary>
/// Bulk upsert handler for machine cost items.
/// Uses ID-based upsert: existing items are updated, new items are created, missing items are deleted.
/// </summary>
public class SaveMachineCostItemsCommandHandler(
    IPricingAnalysisRepository pricingAnalysisRepository,
    PricingCalculationServiceResolver calculationServiceResolver
) : ICommandHandler<SaveMachineCostItemsCommand, SaveMachineCostItemsResult>
{
    public async Task<SaveMachineCostItemsResult> Handle(
        SaveMachineCostItemsCommand command,
        CancellationToken cancellationToken)
    {
        var pricingAnalysis = await pricingAnalysisRepository.GetByIdWithAllDataAsync(
            command.PricingAnalysisId, cancellationToken)
            ?? throw new InvalidOperationException($"PricingAnalysis {command.PricingAnalysisId} not found");

        var method = pricingAnalysis.Approaches
            .SelectMany(a => a.Methods)
            .FirstOrDefault(m => m.Id == command.MethodId)
            ?? throw new InvalidOperationException($"PricingAnalysisMethod {command.MethodId} not found");

        // Save remark
        method.SetRemark(command.Remark);

        // Upsert machine cost items
        UpsertMachineCostItems(method, command.Items);

        // Recalculate totals
        var calculationService = calculationServiceResolver.Resolve(method.MethodType);
        calculationService?.Recalculate(method);

        // Mirror the committed total into the shared PricingFinalValue (single source of truth).
        // Land area and building value are not applicable for MachineryCost.
        method.MirrorMachineCostTotalToFinalValue();
        method.FinalValue!.SetFinalValueOverride(command.FinalValueOverride);
        method.FinalValue.SetIndicatedValue(command.IndicatedValue);

        // The edited FMV total the appraiser typed over wins over the raw FMV sum the calc service
        // just wrote to MethodValue.
        method.SyncMethodValueWithIndicatedValue();
        var totalFmv = method.FinalValue.FinalValue;

        // Roll the recalculated method value up through approach → analysis (null-safe, idempotent).
        var valueBefore = pricingAnalysis.FinalAppraisedValue;
        pricingAnalysis.RecalculateRollup();

        // The rollup only raises AppraisalFinalValuesChangedEvent when the group value moves. A typed
        // machine insurance value changes ValuationAnalyses.InsuranceValue without moving it, so
        // raise the event here (once: when the value did move, the rollup already did).
        if (pricingAnalysis.FinalAppraisedValue == valueBefore && pricingAnalysis.AnchorId.HasValue
            && pricingAnalysis.SubjectType == PricingAnalysisSubjectType.PropertyGroup)
            pricingAnalysis.AddDomainEvent(new AppraisalFinalValuesChangedEvent(pricingAnalysis.AnchorId.Value));

        return new SaveMachineCostItemsResult(
            command.PricingAnalysisId,
            command.MethodId,
            method.MachineCostItems.Count,
            totalFmv
        );
    }

    private static void UpsertMachineCostItems(
        PricingAnalysisMethod method,
        IReadOnlyList<MachineCostItemInput> inputs)
    {
        // Get IDs from request (only existing items have IDs)
        var inputIds = inputs
            .Where(i => i.Id.HasValue)
            .Select(i => i.Id!.Value)
            .ToHashSet();

        // Get existing IDs
        var existingIds = method.MachineCostItems
            .Select(i => i.Id)
            .ToHashSet();

        // Delete items not in request
        var idsToDelete = existingIds.Except(inputIds).ToList();
        foreach (var id in idsToDelete) method.RemoveMachineCostItem(id);

        // Update or create items
        foreach (var input in inputs)
        {
            if (input.Id.HasValue)
            {
                // Update existing
                var existing = method.MachineCostItems.FirstOrDefault(i => i.Id == input.Id.Value);
                if (existing is not null)
                {
                    existing.Update(
                        input.RcnReplacementCost,
                        input.LifeSpanYears,
                        input.ConditionFactor,
                        input.FunctionalObsolescence,
                        input.EconomicObsolescence,
                        // input.MarketDemandAvailable is ignored: the client never refreshes it, so derive it from FMV as the screen does.
                        input.FairMarketValue > 0,
                        input.Notes,
                        input.DisplaySequence
                    );
                    existing.SetFairMarketValue(input.FairMarketValue);
                    existing.SetInsuranceValue(input.InsuranceValue);
                }
            }
            else
            {
                // Create new
                var item = method.AddMachineCostItem(input.AppraisalPropertyId, input.DisplaySequence);
                item.Update(
                    input.RcnReplacementCost,
                    input.LifeSpanYears,
                    input.ConditionFactor,
                    input.FunctionalObsolescence,
                    input.EconomicObsolescence,
                    // input.MarketDemandAvailable is ignored: the client never refreshes it, so derive it from FMV as the screen does.
                    input.FairMarketValue > 0,
                    input.Notes,
                    input.DisplaySequence
                );
                item.SetFairMarketValue(input.FairMarketValue);
                item.SetInsuranceValue(input.InsuranceValue);
            }
        }
    }
}
