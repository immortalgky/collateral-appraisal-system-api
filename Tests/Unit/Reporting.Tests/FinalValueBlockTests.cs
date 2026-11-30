using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>The ปรับมูลค่าสุดท้าย block spans the full page width (a fixed-width label column keeps the value readable).</summary>
public class FinalValueBlockTests
{
    [Fact]
    public async Task The_block_has_no_60_percent_wrapper_and_gives_the_label_column_a_fixed_share()
    {
        var html = await new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance).RenderRawAsync(
            "{{ fv_rows = model.wqs_sections[0].final_rows }}{{ include 'partials/section-final-value' }}",
            new AppraisalSummaryModel { WqsSections = [new WqsSection { FinalRows = [new PricingFinalRow { Label = "มูลค่าสุทธิ", Value = "1,234.00", Unit = "บาท" }] }] },
            CancellationToken.None);

        html.Should().Contain("ปรับมูลค่าสุดท้าย (Adjust Final Value)").And.Contain("<td style=\"width:35%;\">มูลค่าสุทธิ</td>")
            .And.NotContain("width:60%").And.Contain("<table role=\"presentation\" class=\"grid\">");
    }
}
