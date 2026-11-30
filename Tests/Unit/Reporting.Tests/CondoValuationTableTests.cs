using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers.Sections;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>The condo valuation table prints only figures that are known: the stored registration total, the stored market value, and a market rate only when it multiplies out.</summary>
public class CondoValuationTableTests
{
    // (GroupValue = the rounded value the total row prints, unit type, stored rate)
    private static (decimal? GroupValue, string? UnitType, decimal? ValuePerUnit) G(decimal? group, string? unit, decimal? rate) => (group, unit, rate);

    [Fact]
    public void A_single_PerSqm_group_with_a_stored_rate_prints_the_rate_and_rate_times_area_even_when_the_group_value_is_rounded() =>
        CondoSectionLoader.MarketRow([G(5_370_000m, "PerSqm", 119_348m)], 45m).Should().Be((119_348m, 5_370_660m));

    [Fact]
    public void The_amount_is_rate_times_area_rounded_to_satang() =>
        CondoSectionLoader.MarketRow([G(1_240m, "perSqm", 123.4567m)], 10m).Should().Be((123.4567m, 1_234.57m));   // 1234.567 -> 1234.57

    [Theory]
    [InlineData("PerUnit")]
    [InlineData("PerSqWa")]
    [InlineData(null)]
    [InlineData("")]
    public void Any_other_unit_type_prints_no_rate_and_the_stored_value(string? unitType) =>
        CondoSectionLoader.MarketRow([G(2_000_000m, unitType, 50_000m)], 40m).Should().Be((null, 2_000_000m));

    [Fact]
    public void A_missing_rate_or_area_prints_no_rate_and_the_stored_value()
    {
        CondoSectionLoader.MarketRow([G(2_000_000m, "PerSqm", null)], 40m).Should().Be((null, 2_000_000m));
        CondoSectionLoader.MarketRow([G(2_000_000m, "PerSqm", 50_000m)], 0m).Should().Be((null, 2_000_000m));
    }

    [Fact]
    public void Two_priced_groups_print_no_rate_even_when_each_is_PerSqm_and_the_amount_is_their_summed_stored_value() =>
        CondoSectionLoader.MarketRow([G(1_000_000m, "PerSqm", 50_000m), G(1_000_000m, "PerSqm", 50_000m)], 20m).Should().Be((null, 2_000_000m));

    [Fact]
    public void No_priced_group_prints_nothing() =>
        CondoSectionLoader.MarketRow([], 40m).Should().Be((null, null));

    private static Task<string> RenderAsync(CondoValuationDetail v) =>
        new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance).RenderRawAsync(
            "{{ cval = model.condo_section.valuation }}{{ include 'partials/book-condo-valuation' }}",
            new AppraisalSummaryModel { AppraisalDate = new DateTime(2026, 1, 5), CondoSection = new CondoSection { Valuation = v } }, CancellationToken.None);

    [Fact]
    public async Task The_registration_rows_show_rate_area_and_amount_and_nothing_prints_under_the_table()
    {
        var html = await RenderAsync(new CondoValuationDetail
        {
            InteriorArea = 41m, BalconyArea = 4m, RegistrationPricePerSqm = 65_000m, RegistrationAmount = 2_925_000m, Remark = "หมายเหตุตัวอย่าง",
            InteriorAmount = 2_665_000m, BalconyAmount = 260_000m,
            MarketArea = 45m, MarketPricePerSqm = 119_348m, MarketAmount = 5_370_660m, TotalRoundedValue = 5_370_000m
        });

        html.Should().Contain("<td>พื้นที่ภายในห้องชุด</td>").And.Contain("<td class=\"num\">65,000.00</td>")
            .And.Contain("<td class=\"num\">2,665,000.00</td>").And.Contain("<td class=\"num\">260,000.00</td>")
            .And.Contain("<td class=\"num\">41.00</td>").And.Contain("<td class=\"num\">4.00</td>");
        html.Should().NotContain("รวมราคาประเมินทุนทรัพย์").And.NotContain("2,925,000.00")   // no registration total row
            .And.NotContain("บาทถ้วน").And.NotContain("ประเมินเมื่อวันที่").And.NotContain("หมายเหตุ");
        html.Should().Contain("119,348.00").And.Contain("5,370,660.00").And.Contain("5,370,000.00");   // the market row = rate x area, the total stays rounded
        html.Should().Contain("<th>รายการ</th>").And.NotContain("border-top:0");
        html.TrimEnd().Should().EndWith("</table>");   // nothing follows the table
    }

    [Fact]
    public async Task An_area_without_a_rate_prints_dashes_for_its_rate_and_amount()
    {
        var html = await RenderAsync(new CondoValuationDetail { InteriorArea = 33m });

        html.Should().Contain("<td class=\"num\">33.00</td>");
        html.Should().NotContain("รวมราคาประเมินทุนทรัพย์");
    }
}
