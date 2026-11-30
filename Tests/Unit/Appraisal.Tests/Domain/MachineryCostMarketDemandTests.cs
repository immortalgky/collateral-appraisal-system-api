using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Services;

namespace Appraisal.Tests.Domain;

/// <summary>Market demand follows each item's final FMV in the recalculation itself, so every caller (save, property-delete cleanup) keeps it in step.</summary>
public class MachineryCostMarketDemandTests
{
    private static MachineCostItem Item(PricingAnalysisMethod method, decimal? rcn, decimal? lifeSpan, decimal? fmv)
    {
        var item = method.AddMachineCostItem(Guid.NewGuid(), 1);
        item.Update(rcn, lifeSpan, 1m, 1m, 1m, null, 1);
        item.SetFairMarketValue(fmv);
        return item;
    }

    [Fact]
    public void Recalculate_sets_market_demand_from_the_fmv_it_leaves_on_each_item()
    {
        var pa = PricingAnalysis.CreateForPropertyGroup(Guid.NewGuid());
        var method = pa.AddApproach("Cost").AddMethod("MachineryCost");
        var valued = Item(method, 1_000m, 10m, 800m);
        var noRcn = Item(method, null, 10m, 500m);       // Recalculate clears its FMV
        var zeroLife = Item(method, 1_000m, 0m, 500m);   // and this one's

        new MachineryCostCalculationService().Recalculate(method);

        Assert.True(valued.MarketDemandAvailable);
        Assert.False(noRcn.MarketDemandAvailable);
        Assert.False(zeroLife.MarketDemandAvailable);
        Assert.Equal(800m, method.MethodValue);
    }
}
