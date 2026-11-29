using Appraisal.Application.Features.PricingAnalysis.SaveMachineCostItems;
using Appraisal.Application.Services;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Events;
using Appraisal.Domain.Services;
using NSubstitute;

namespace Appraisal.Tests.Application.Services;

/// <summary>
/// Machinery insurance capital (ทุนประกันภัยเครื่องจักร): a machine's typed value, else its FMV, summed over the
/// group's selected machinery cost method; a machinery group without one insures at its appraisal value.
/// BuildingInsuranceCalculator carries the same rule in SQL; the Integration InsuranceConsistencyTests sum a
/// building + condo + machinery appraisal through both paths and check they agree.
/// </summary>
public class MachineryInsuranceValueTests
{
    private static MachineCostItem Item(decimal? fmv, decimal? typed)
    {
        var item = MachineCostItem.Create(Guid.NewGuid(), Guid.NewGuid(), 1);
        item.SetFairMarketValue(fmv);
        item.SetInsuranceValue(typed);
        return item;
    }

    [Fact]
    public void Typed_value_beats_fmv()
        => Assert.Equal(900m, AppraisalValuationSummaryService.MachineryGroupInsurance(5_000m, [Item(1_000m, 900m)]));

    [Fact]
    public void A_row_with_no_fmv_insures_nothing_even_with_a_typed_value()
        => Assert.Equal(0m, AppraisalValuationSummaryService.MachineryGroupInsurance(5_000m, [Item(null, 900m)]));   // locked: the typed figure is kept, not counted

    [Fact]
    public void A_valued_row_with_a_typed_value_insures_the_typed_value()
        => Assert.Equal(900m, Item(1_000m, 900m).EffectiveInsuranceValue);

    [Fact]
    public void A_valued_row_without_a_typed_value_insures_its_fmv()
        => Assert.Equal(1_000m, Item(1_000m, null).EffectiveInsuranceValue);

    [Fact]
    public void Typed_zero_is_a_typed_value_not_a_fallback()
        => Assert.Equal(0m, AppraisalValuationSummaryService.MachineryGroupInsurance(5_000m, [Item(1_000m, 0m)]));

    [Fact]
    public void Not_typed_falls_back_to_fmv_per_machine()
        => Assert.Equal(900m + 2_000m + 0m, AppraisalValuationSummaryService.MachineryGroupInsurance(
            5_000m, [Item(1_000m, 900m), Item(2_000m, null), Item(null, null)]));

    [Fact]
    public void No_selected_cost_method_uses_the_group_appraisal_value()
    {
        Assert.Equal(5_000m, AppraisalValuationSummaryService.MachineryGroupInsurance(5_000m, null));
        Assert.Equal(0m, AppraisalValuationSummaryService.MachineryGroupInsurance(null, null));
    }

    [Fact]
    public void Clone_carries_the_typed_value()
    {
        var clone = MachineCostItem.CloneForMethod(Item(1_000m, 900m), Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(900m, clone.InsuranceValue);
    }

    private static (PricingAnalysis Pa, PricingAnalysisMethod Method, SaveMachineCostItemsCommandHandler Handler) Save()
    {
        var pa = PricingAnalysis.CreateForPropertyGroup(Guid.NewGuid());
        var approach = pa.AddApproach("Cost");
        var method = approach.AddMethod("MachineryCost");
        pa.SelectMethod(method.Id);
        pa.SelectApproach(approach.Id);
        var repo = Substitute.For<IPricingAnalysisRepository>();
        repo.GetByIdWithAllDataAsync(pa.Id, Arg.Any<CancellationToken>()).Returns(pa);
        return (pa, method, new SaveMachineCostItemsCommandHandler(
            repo, new PricingCalculationServiceResolver(new IncomeCalculationService())));
    }

    private static MachineCostItemInput Input(Guid propertyId, decimal? typed, Guid? id = null) =>
        new(id, propertyId, 0, 1_000m, 10m, 0m, 1m, 1m, 1_000m, true, null, typed);

    [Fact]
    public async Task Save_stores_the_typed_value_and_null_stays_null()
    {
        var (pa, method, handler) = Save();
        await handler.Handle(new SaveMachineCostItemsCommand(
            pa.Id, method.Id, [Input(Guid.NewGuid(), 800m), Input(Guid.NewGuid(), null)]), CancellationToken.None);

        Assert.Equal([800m, null], method.MachineCostItems.OrderByDescending(i => i.InsuranceValue).Select(i => i.InsuranceValue));
    }

    [Fact]
    public async Task Typing_only_an_insurance_value_still_recomputes_the_appraisal_total()
    {
        var (pa, method, handler) = Save();
        var prop = Guid.NewGuid();
        await handler.Handle(new SaveMachineCostItemsCommand(pa.Id, method.Id, [Input(prop, null)]), CancellationToken.None);
        pa.ClearDomainEvents();

        var existingId = method.MachineCostItems.Single().Id;
        await handler.Handle(new SaveMachineCostItemsCommand(pa.Id, method.Id, [Input(prop, 700m, existingId)]), CancellationToken.None);

        // The FMV total did not move, so the rollup raised nothing; the handler raises exactly one.
        Assert.Single(pa.DomainEvents.OfType<AppraisalFinalValuesChangedEvent>());
    }

    [Fact]
    public void Validator_rejects_a_negative_value_and_accepts_null_and_zero()
    {
        var validator = new SaveMachineCostItemsCommandValidator();
        SaveMachineCostItemsCommand Cmd(decimal? v) => new(Guid.NewGuid(), Guid.NewGuid(), [Input(Guid.NewGuid(), v)]);

        Assert.False(validator.Validate(Cmd(-1m)).IsValid);
        Assert.True(validator.Validate(Cmd(0m)).IsValid);
        Assert.True(validator.Validate(Cmd(null)).IsValid);
    }
}
