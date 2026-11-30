using Appraisal.Domain.Appraisals;

namespace Appraisal.Tests.Domain;

public class MachineryAppraisalSummaryTests
{
    [Fact]
    public void Update_patches_market_demand_level_fields()
    {
        var summary = MachineryAppraisalSummary.Create(Guid.NewGuid());

        summary.Update(marketDemandLevel: "99", marketDemandLevelOther: "ตามฤดูกาล");
        Assert.Equal("99", summary.MarketDemandLevel);
        Assert.Equal("ตามฤดูกาล", summary.MarketDemandLevelOther);

        // null keeps the old value
        summary.Update(marketDemandLevel: null, marketDemandLevelOther: null);
        Assert.Equal("99", summary.MarketDemandLevel);
        Assert.Equal("ตามฤดูกาล", summary.MarketDemandLevelOther);

        // "" clears
        summary.Update(marketDemandLevel: "", marketDemandLevelOther: "");
        Assert.Equal("", summary.MarketDemandLevel);
        Assert.Equal("", summary.MarketDemandLevelOther);
    }
}
